using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// The tabs built from generic views (rows and Markdown cards): a forge's own tabs, such as discussions,
/// releases or packages, and the plain run view. Ids: the kind for a list, and <c>PREFIX:ID</c> (<see cref="ForgeTab.ItemPrefix"/>, or <c>run:ID</c>) for one item. Like the issue tabs it
/// polls while shown and redraws only when the host's revision moves.
/// </summary>
internal sealed class ForgeViewTab : Border
{
    private readonly IPluginUIContext context;
    private readonly string workspace;
    private readonly bool standalone;
    private readonly string kind;
    private readonly ForgePage page = new();
    private ScrollViewer scroll => page.Scroll;
    private readonly DispatcherTimer poll = new();
    private readonly Dictionary<string, string> filters = [];
    private readonly ForgeLinker linker;
    private readonly List<ForgeCard> pendingCards = [];
    private ForgeComposer? composer;
    private ForgeView? shown;
    private string repoSlug = "";
    private string itemId = "";
    private int limit = 30;
    private string? revision;
    private int generation;
    private CancellationTokenSource? lifetime;
    private readonly ForgeFreshness freshness;

    /// <summary>Where avatar bytes come from: the host. Checks replace it.</summary>
    internal Func<string, Task<byte[]?>>? AvatarSource { get; set; }

    private readonly ForgeSite site;
    private readonly ForgeTab? own;

    public ForgeViewTab(IPluginUIContext context, ForgeSite site, string workspace, string id)
    {
        this.site = site;
        AvatarSource = ForgeAvatars.Source(context);
        this.context = context;
        this.workspace = workspace;
        Name = "ForgeViewTab";
        var parts = id.Split(':', 2);
        own = site.Forge.Tabs.FirstOrDefault(tab => tab.Id == parts[0] || tab.ItemPrefix.Length > 0 && tab.ItemPrefix == parts[0]);
        kind = parts[0] == "run" ? ForgeMethods.Runs : own?.Id ?? parts[0];
        if (parts.Length == 2) { itemId = parts[1]; standalone = true; }
        linker = new(site, () => repoSlug, HandleLink);
        freshness = new(page, Refresh, ForgeWebLink.Key(site, workspace, id), site) { Fix = new(context, site, workspace, Refresh) };
        Child = freshness;
        page.Show(null, Ui.Status("Loading…"));
        poll.Tick += (_, _) => Refresh();
        AttachedToVisualTree += (_, _) => { lifetime = new(); poll.Interval = TimeSpan.FromSeconds(Math.Clamp(context.Settings<ForgeSettings>().PollSeconds, 15, 600)); poll.Start(); Refresh(); };
        DetachedFromVisualTree += (_, _) => { poll.Stop(); lifetime?.Cancel(); generation++; };
    }

    private bool HandleLink(string url)
    {
        if (site.LinkTarget(url, repoSlug) is not { } target) return false;
        var parts = target.Id.Split(':', 2);
        if (!standalone && itemId.Length == 0 && parts.Length == 2 && (parts[0] == "run" && kind == ForgeMethods.Runs || own is { ItemPrefix.Length: > 0 } && parts[0] == own.ItemPrefix))
        {
            itemId = parts[1]; revision = null; Refresh();
        }
        else _ = OpenLinkedAsync(target.Id, target.Title);
        return true;
    }

    private async Task OpenLinkedAsync(string id, string title)
    {
        try { await context.OpenDocumentAsync(workspace, site.Forge.Scheme, site.DocumentId(id), ForgeUI.Title(site, title)); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Notify(PluginNotificationKind.Error, "Couldn't open " + site.Forge.Words.Forge, error.Message); }
    }

    private void Refresh()
    {
        var mine = ++generation;
        var token = lifetime?.Token ?? CancellationToken.None;
        _ = LoadAsync(mine, token);
    }

    private async Task LoadAsync(int mine, CancellationToken token)
    {
        var request = new ForgeViewParams(workspace, kind, itemId, [.. filters.Select(f => new ForgeFilterValue(f.Key, f.Value))], limit, revision) { Remote = site.Remote };
        ForgeView view;
        try { view = await Task.Run(async () => await context.RequestAsync(ForgeMethods.View, request, token).AsTask(), token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { if (mine == generation) { revision = null; page.Show(null, Message(error.Message)); } return; }
        if (mine != generation || token.IsCancellationRequested) return;
        freshness.Apply(view.Cached);
        if (view.Problem is not null) { revision = null; page.Show(null, ForgeFixButton.Under(Message(view.Problem), view.Problem, context, site, workspace, () => { revision = null; Refresh(); })); return; }
        if (view.Unchanged) { composer?.SetViewer(ForgeListTab.Viewer(shown?.Viewer, view.Cached), AvatarSource); return; }
        revision = view.Revision;
        shown = view;
        repoSlug = RepoFrom(site, view);
        Render(view);
    }

    /// <summary>The owner/name of the repository, read from the first address of the site in the answer.</summary>
    private static string RepoFrom(ForgeSite site, ForgeView view)
    {
        if (view.RepoUrl.Length > 0) return site.RepoOf(view.RepoUrl);
        var url = view.Rows.Select(r => r.Url).Concat([view.Summary]).FirstOrDefault(site.Allows) ?? "";
        return url.Length > 0 ? site.RepoOf(url) : "";
    }

    internal void Render(ForgeView view)
    {
        var repoUrl = ForgeWebLink.RepoUrl(site, view);
        var repo = repoUrl.Length > 0 ? site.RepoOf(repoUrl) : "";
        freshness.Url = repo.Length == 0 ? "" : site.PageUrl(repo, itemId.Length > 0 && own is { ItemPrefix.Length: > 0 } ? own.ItemPrefix + ":" + itemId : kind);
        var offset = scroll.Offset;
        var body = Build(view, out var top);
        page.Show(top, body);
        Dispatcher.UIThread.Post(() => scroll.Offset = offset, DispatcherPriority.Loaded);
    }

    private void Posted(ForgeEvent? posted, string? state)
    {
        if (posted is not null) pendingCards.Add(new("", posted.Author, posted.At, "", posted.Body) { Id = posted.Id, AvatarUrl = posted.AvatarUrl });
        if (shown is not null) Render(shown);
        revision = null;
        Refresh();
    }

    private Control Build(ForgeView view, out Control top)
    {
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(24, 0, 24, 16), MaxWidth = 1012, Name = "ForgeView" };
        var header = new StackPanel { Spacing = 12, Margin = new Thickness(24, 16, 24, 12), MaxWidth = 1012 };
        top = header;
        if (itemId.Length > 0 && !standalone)
            header.Children.Add(Ui.Button(kind == ForgeMethods.Runs ? site.Forge.Words.Runs : own?.Label ?? kind, () => { itemId = ""; revision = null; Refresh(); }, ForgeIcons.ArrowLeft));
        var title = Ui.SelectableText(view.Title, Ui.TextBrush, 22);
        title.FontWeight = FontWeight.SemiBold; title.TextWrapping = TextWrapping.Wrap; title.Name = "ForgeViewTitle";
        header.Children.Add(title);
        if (view.Subtitle.Length > 0)
        {
            var sub = Ui.Text(view.Subtitle, Ui.Muted, 13); sub.TextWrapping = TextWrapping.Wrap; sub.TextTrimming = TextTrimming.None;
            header.Children.Add(sub);
        }
        if (view.State is not "none" && itemId.Length > 0) header.Children.Add(Ui.Text(StateText(view.State), ForgeListTab.Muted(StateTone(view.State)), 14));
        if (view.Filters.Count > 0)
        {
            var chips = new WrapPanel();
            foreach (var filter in view.Filters) chips.Children.Add(Chip(filter));
            header.Children.Add(chips);
        }
        if (view.Summary.Length > 0 && itemId.Length == 0) header.Children.Add(Ui.Text(view.Summary + (kind == ForgeMethods.Runs ? "   Auto-refresh: " + (int)poll.Interval.TotalSeconds + "s" : ""), Ui.Muted, 13));
        if (view.Rows.Count > 0 || (view.Cards.Count == 0 && itemId.Length == 0))
        {
            var frame = new StackPanel { Name = "ForgeRows" };
            foreach (var row in view.Rows) frame.Children.Add(Row(row));
            if (view.Rows.Count == 0) frame.Children.Add(new Border { Padding = new Thickness(24), Child = Ui.Text("No results matched your search.") });
            root.Children.Add(new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = frame });
        }
        var remaining = ForgePending.Remaining(pendingCards, view.Cards);
        pendingCards.Clear(); pendingCards.AddRange(remaining);
        foreach (var card in view.Cards.Concat(pendingCards)) root.Children.Add(Card(card));
        if (own is { ItemComments: true } && site.Forge.Capabilities.Comments && itemId.Length > 0 && view.Cards.Count > 0 && int.TryParse(itemId, out var itemNumber))
        {
            var number = itemId;
            if (composer is null || composerKey != number)
            {
                composer = new ForgeComposer($"{site.Key(workspace)}|{kind}|{number}", false, async (action, body) =>
                    await Task.Run(async () => await context.RequestAsync(ForgeMethods.Post, new ForgePostParams(workspace, kind, itemNumber, action, body) { Remote = site.Remote }, lifetime?.Token ?? default).AsTask()),
                    Posted, linker)
                { Fix = new(context, site, workspace, null) };
                composerKey = number;
            }
            composer.Detach();
            composer.SetViewer(ForgeListTab.Viewer(view.Viewer, view.Cached), AvatarSource);
            root.Children.Add(composer);
        }
        if (view.HasMore)
        {
            var more = Ui.Button("Show more", () => { limit += 30; revision = null; Refresh(); });
            more.HorizontalAlignment = HorizontalAlignment.Center;
            root.Children.Add(more);
        }
        return root;
    }

    private string composerKey = "";

    private Control Chip(ForgeFilter filter)
    {
        var chipText = Ui.Text(filter.Label + (filter.Value.Length > 0 ? ": " + filter.Value : "") + " ▾", Ui.TextBrush, 13);
        var button = new Button { Name = "ForgeChip" + filter.Label, Content = chipText, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 8, 0) };
        HoverLink.Apply(chipText, button);
        var flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        flyout.Items.Add(Ui.Menu("Clear " + filter.Label.ToLowerInvariant(), () => Choose(filter.Key, "")));
        foreach (var option in filter.Options) flyout.Items.Add(Ui.Menu(option, () => Choose(filter.Key, option)));
        button.Flyout = flyout;
        return button;
    }

    private void Choose(string key, string value)
    {
        if (value.Length == 0) filters.Remove(key); else filters[key] = value;
        limit = 30; revision = null; Refresh();
    }

    private Control Row(ForgeRow row)
    {
        var grid = new Grid { ColumnDefinitions = new("Auto,*,Auto"), Margin = new Thickness(12 + row.Indent * 28, 8, 12, 8) };
        var icon = Ui.Icon(StateGlyph(row.State), ForgeListTab.Muted(StateTone(row.State)), 16);
        icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 2, 0, 0);
        if (row.State != "none") grid.Children.Add(icon);
        var text = new StackPanel { Spacing = 2, Margin = new Thickness(row.State == "none" ? 0 : 10, 0, 0, 0) };
        var titleRow = new WrapPanel();
        var title = Ui.Text(row.Title, Ui.TextBrush, 14);
        title.Name = "ForgeTitle" + row.Id;
        title.FontWeight = row.Indent == 0 ? FontWeight.SemiBold : FontWeight.Normal;
        title.Margin = new Thickness(0, 0, 8, 0);
        titleRow.Children.Add(title);
        foreach (var chip in row.Chips) titleRow.Children.Add(ForgeListTab.LabelChip(chip.Color.Length == 0 ? chip with { Color = "ddf4ff" } : chip));
        text.Children.Add(titleRow);
        if (row.Meta.Length > 0 || row.At.Length > 0)
        {
            var meta = Ui.Text(row.Meta + (row.At.Length > 0 ? (row.Meta.Length > 0 ? " · " : "") + ForgeListTab.Ago(row.At) : ""), Ui.Muted, 12);
            if (row.Person is not { } person) text.Children.Add(meta);
            else
            {
                var by = new Grid { ColumnDefinitions = new("Auto,*") };
                var avatar = ForgeAvatars.Avatar(person, AvatarSource, 20);
                avatar.Margin = new Thickness(0, 0, 6, 0);
                by.Children.Add(avatar);
                Grid.SetColumn(meta, 1); by.Children.Add(meta);
                text.Children.Add(by);
            }
        }
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (row.Right.Length > 0) { var right = Ui.Text(row.Right, Ui.Muted, 12); Grid.SetColumn(right, 2); grid.Children.Add(right); }
        var border = new Border { Name = "ForgeRow" + row.Id, Child = grid, BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1) };
        if (itemId.Length == 0 && (kind == ForgeMethods.Runs || own is { ItemPrefix.Length: > 0 }))
        {
            border.Background = Brushes.Transparent;
            HoverLink.Apply(title, border, () => { itemId = row.Id; revision = null; Refresh(); });
            border.PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(border).Properties;
                if (point.IsRightButtonPressed || e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Meta) || e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control)) _ = OpenTabAsync(row);
                else if (point.IsLeftButtonPressed) { itemId = row.Id; revision = null; Refresh(); }
            };
        }
        return border;
    }

    private async Task OpenTabAsync(ForgeRow row)
    {
        var run = kind == ForgeMethods.Runs;
        var prefix = run ? "run" : own?.ItemPrefix ?? "";
        if (prefix.Length == 0) return;
        try { await context.OpenDocumentAsync(workspace, site.Forge.Scheme, site.DocumentId(prefix + ":" + row.Id), ForgeUI.Title(site, run ? "Run " + row.Title : (own?.ItemTitle ?? "") + row.Id)); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Notify(PluginNotificationKind.Error, "Couldn't open " + site.Forge.Words.Forge, error.Message); }
    }

    private Control Card(ForgeCard card)
    {
        var header = card.Title.Length > 0 ? card.Title : "";
        var body = card.Body.Length == 0 ? "No description provided." : card.Body;
        var shell = ForgeListTab.Card(card.Author, card.At, (card.Note + (card.Badge.Length > 0 ? " · " + card.Badge : "")).Trim(), body, null, linker,
            () => ForgeAvatars.Avatar(new(card.Author, card.AvatarUrl), AvatarSource, 20));
        if (header.Length == 0) return shell;
        var panel = new StackPanel { Spacing = 6 };
        var heading = Ui.SelectableText(header + (card.Badge.Length > 0 ? "  [" + card.Badge + "]" : ""), Ui.TextBrush, 18);
        heading.FontWeight = FontWeight.SemiBold; heading.Name = "ForgeCardHeading";
        panel.Children.Add(heading);
        panel.Children.Add(shell);
        return panel;
    }

    private static string StateTone(string state) => state switch { "success" or "open" or "answered" => "passing", "failure" => "failing", _ => "pending" };

    private static string StateText(string state) => state switch
    {
        "success" => "Success",
        "failure" => "Failed",
        "cancelled" => "Canceled",
        "skipped" => "Skipped",
        "running" => "In progress",
        "queued" => "Queued",
        "answered" => "Answered",
        "closed" => "Closed",
        _ => "Open"
    };

    private static string StateGlyph(string state) => state switch
    {
        "success" or "answered" => ForgeIcons.CheckboxCircleFill,
        "failure" => ForgeIcons.CloseCircleFill,
        "cancelled" => ForgeIcons.StopCircle,
        "skipped" => ForgeIcons.SkipForward,
        "running" => ForgeIcons.Loader,
        "queued" => ForgeIcons.Time,
        "closed" => ForgeIcons.CheckboxCircle,
        _ => ForgeIcons.RecordCircle
    };

    private static Control Message(string text)
    {
        var line = Ui.Status(text, Ui.Muted, 14);
        line.Name = "ForgeMessage";
        return line;
    }
}