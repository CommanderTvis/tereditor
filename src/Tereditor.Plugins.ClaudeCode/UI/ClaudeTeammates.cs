using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>
/// Agent-team teammates as a companion of their lead's terminal: one item per teammate, with the lead's live status of each,
/// showing the chosen teammate's terminal in the pane. A teammate opened as a tab of its own stays listed and points there.
/// </summary>
internal sealed class ClaudeTeammates(IPluginUIContext context, ClaudeCodeStore store)
{
    public const string Kind = "teammates";

    private readonly Dictionary<(string Workspace, string Lead), TeammateList> lists = [];
    private readonly Dictionary<(string Workspace, string Lead), string> chosen = [];
    private readonly HashSet<(string Workspace, string TabKey)> promoted = [];

    /// <summary>Raised on the UI thread when a lead's list or choice changed.</summary>
    public event Action<CompanionHost>? Changed;

    /// <summary>Folds a push or snapshot row in; call on the UI thread.</summary>
    public void Apply(TeammateList list)
    {
        var key = (list.WorkspaceId, list.LeadTabKey);
        if (list.Teammates.Count == 0) { lists.Remove(key); chosen.Remove(key); }
        else lists[key] = list;
        Changed?.Invoke(new CompanionHost(list.WorkspaceId, list.LeadTabKey));
        context.Invalidate();
    }

    public void EvictWorkspace(string workspaceId)
    {
        foreach (var key in lists.Keys.Where(key => key.Workspace == workspaceId).ToArray()) { lists.Remove(key); chosen.Remove(key); }
        promoted.RemoveWhere(key => key.Workspace == workspaceId);
        foreach (var key in shownStatus.Keys.Where(key => key.Workspace == workspaceId).ToArray()) shownStatus.Remove(key);
    }

    private readonly Dictionary<(string Workspace, string TabKey), CompanionItemStatus> shownStatus = [];

    /// <summary>
    /// Whether a status report moved a teammate's shown status, which redraws its lead's header. Most reports (each tool call)
    /// leave it as it was and redraw nothing, so an open list or a focused header is not rebuilt under the user.
    /// </summary>
    public bool StatusMoved(string workspaceId, string tabKey)
    {
        if (lists.Values.Where(list => list.WorkspaceId == workspaceId).SelectMany(list => list.Teammates).FirstOrDefault(teammate => teammate.TabKey == tabKey) is not { } teammate)
            return false;
        var status = StatusOf(teammate, store.Session(workspaceId, tabKey));
        if (shownStatus.TryGetValue((workspaceId, tabKey), out var shown) && shown == status) return false;
        shownStatus[(workspaceId, tabKey)] = status;
        return true;
    }

    public IReadOnlyList<Teammate> Of(CompanionHost host) => lists.GetValueOrDefault((host.WorkspaceId, host.TabKey))?.Teammates ?? [];

    public Teammate? Current(CompanionHost host)
    {
        var teammates = Of(host);
        var key = chosen.GetValueOrDefault((host.WorkspaceId, host.TabKey));
        return teammates.FirstOrDefault(teammate => teammate.TabKey == key) ?? teammates.FirstOrDefault();
    }

    public void Select(CompanionHost host, int index)
    {
        var teammates = Of(host);
        if (index < 0 || index >= teammates.Count) return;
        chosen[(host.WorkspaceId, host.TabKey)] = teammates[index].TabKey;
        Changed?.Invoke(host);
        context.Invalidate();
    }

    public bool IsPromoted(CompanionHost host, Teammate teammate) => promoted.Contains((host.WorkspaceId, teammate.TabKey));

    /// <summary>Opens the teammate as a terminal tab of its own; the pane then points to it.</summary>
    public async Task PromoteAsync(CompanionHost host, Teammate teammate)
    {
        promoted.Add((host.WorkspaceId, teammate.TabKey));
        Changed?.Invoke(host);
        try { await context.OpenTerminalAsync(host.WorkspaceId, new TerminalOpenOptions { TabKey = teammate.TabKey, Title = teammate.Name }); }
        catch (Exception error) when (error is not OperationCanceledException) { context.Log.Warn("Opening a teammate's tab failed: " + error.Message); }
    }

    /// <summary>Shows the teammate in the pane again instead of its tab.</summary>
    public void ShowHere(CompanionHost host, Teammate teammate)
    {
        promoted.Remove((host.WorkspaceId, teammate.TabKey));
        Changed?.Invoke(host);
    }

    /// <summary>A teammate's live state, from its own terminal's status reports.</summary>
    public static CompanionItemStatus StatusOf(Teammate teammate, ClaudeSessionState? session) =>
        !teammate.Started ? CompanionItemStatus.None : session?.Status switch
        {
            ClaudeCodeStatus.Blocked or ClaudeCodeStatus.Idle => CompanionItemStatus.Waiting,
            ClaudeCodeStatus.Done or ClaudeCodeStatus.Failed => CompanionItemStatus.Done,
            _ => CompanionItemStatus.Running
        };

    public CompanionRegistration Registration() => new(Kind, "Teammate", "team-line", host => Of(host).Count > 0, host => new TeammatePane(this, host))
    {
        InstanceTitle = host => Current(host)?.Name,
        Items = host => [.. Of(host).Select(teammate => teammate.Name)],
        ItemDetails = host =>
        {
            var current = Current(host);
            return [.. Of(host).Select(teammate => new CompanionItem(teammate.Name)
            {
                Icon = "asset:claude.svg",
                Status = StatusOf(teammate, store.Session(host.WorkspaceId, teammate.TabKey)),
                Current = ReferenceEquals(teammate, current)
            })];
        },
        SelectItem = Select
    };

    /// <summary>The pane: the chosen teammate's terminal under a bar naming it, with a button that opens it as a tab.</summary>
    private sealed class TeammatePane : DockPanel
    {
        private readonly ClaudeTeammates owner;
        private readonly CompanionHost host;
        private readonly TextBlock name = Ui.Text("", Ui.TextBrush, 12);
        private readonly Button promote;
        private readonly ContentControl body = new();
        private string? shown;
        private bool shownPromoted;

        public TeammatePane(ClaudeTeammates owner, CompanionHost host)
        {
            this.owner = owner; this.host = host;
            Name = "ClaudeTeammatePane";
            LastChildFill = true;
            promote = new Button { Name = "ClaudeTeammateOpenTab", Content = "Open as Tab", Padding = new Thickness(8, 2), VerticalAlignment = VerticalAlignment.Center };
            promote.Click += (_, _) => { if (owner.Current(host) is { } teammate) _ = owner.PromoteAsync(host, teammate); };
            var bar = new DockPanel { LastChildFill = true, Margin = new Thickness(LayoutRoles.PanelInset, 4) };
            DockPanel.SetDock(promote, Dock.Right);
            bar.Children.Add(promote);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            bar.Children.Add(name);
            DockPanel.SetDock(bar, Dock.Top);
            Children.Add(bar);
            Children.Add(body);
            Refresh();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            owner.Changed += OnChanged;
            Refresh();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            owner.Changed -= OnChanged;
            base.OnDetachedFromVisualTree(e);
        }

        private void OnChanged(CompanionHost changed) { if (changed == host) Refresh(); }

        private void Refresh()
        {
            var teammate = owner.Current(host);
            name.Text = teammate?.Name ?? "No teammate";
            var isPromoted = teammate is not null && owner.IsPromoted(host, teammate);
            promote.IsVisible = teammate is not null && !isPromoted;
            if (teammate?.TabKey == shown && isPromoted == shownPromoted && body.Content is not null) return;
            shown = teammate?.TabKey; shownPromoted = isPromoted;
            if (teammate is null) body.Content = Ui.Note("The team has no teammates now.", Ui.Muted, 12);
            else if (isPromoted)
            {
                var note = new StackPanel { Spacing = 8, Margin = new Thickness(LayoutRoles.PanelInset), Name = "ClaudeTeammateInTab" };
                note.Children.Add(Ui.Note(teammate.Name + " is open in a tab.", Ui.Muted, 12));
                var showTab = new Button { Content = "Show Tab", Padding = new Thickness(8, 2) };
                showTab.Click += (_, _) => _ = owner.PromoteAsync(host, teammate);
                var here = new Button { Content = "Show Here", Padding = new Thickness(8, 2) };
                here.Click += (_, _) => owner.ShowHere(host, teammate);
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                buttons.Children.Add(showTab);
                buttons.Children.Add(here);
                note.Children.Add(buttons);
                body.Content = note;
            }
            else body.Content = owner.EmbedOrNote(host, teammate);
        }
    }

    private Control EmbedOrNote(CompanionHost host, Teammate teammate)
    {
        try { return context.EmbedTerminal(host.WorkspaceId, teammate.TabKey); }
        catch (NotSupportedException)
        {
            var note = new StackPanel { Spacing = 8, Margin = new Thickness(LayoutRoles.PanelInset) };
            note.Children.Add(Ui.Note("This app cannot show the teammate here.", Ui.Muted, 12));
            var open = new Button { Content = "Open as Tab", Padding = new Thickness(8, 2) };
            open.Click += (_, _) => _ = PromoteAsync(host, teammate);
            note.Children.Add(open);
            return note;
        }
    }
}