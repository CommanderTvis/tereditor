using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;

using Tereditor.Plugins.Agent.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.ClaudeCode.UI;

/// <summary>What the capabilities surface asks of the pane: open a source, review an edit, run one of Claude's commands, and keep which parents are folded.</summary>
internal interface IClaudeCapabilityHost
{
    /// <summary>The project the pane describes, or null when none is open.</summary>
    string? ProjectRoot { get; }
    /// <summary>The shared tereditor tools row, which reads its list when the tab is shown.</summary>
    Control TereditorTools();
    /// <summary>The pane's refresh button, free of any parent, for the heading row; null when there is none.</summary>
    RefreshSlot? RefreshSlot();
    void Open(string path, IReadOnlyList<string>? keyPath);
    void Review(PendingEdit pending);
    void Uninstall(PluginUninstallTarget target);
    void Move(PluginMoveTarget target);
    void MoveSkill(SkillMoveTarget target);
    /// <summary>The file manager's menu label, or null when the host's files are not on this computer.</summary>
    string? RevealLabel { get; }
    void Reveal(string path);
    /// <summary>Asks, naming what goes, then deletes a skill folder, command file or subagent file.</summary>
    void Delete(ClaudeEntryKind kind, string path, string name);
    /// <summary>A skill folder's other files, relative to it, from the snapshot.</summary>
    IReadOnlyList<string> SkillFolderFiles(string folder);
    void Marketplace(ClaudeMarketplaceAction action);
    void Add(string kind);
    bool IsCollapsed(string key);
    void SetCollapsed(string key, bool collapsed);
    /// <summary>Whether a sign-in to this server can finish on this computer.</summary>
    bool CanSignIn(string server);
    /// <summary>Signs in to, reconnects or switches a server through Claude Code; its row then says where it stands.</summary>
    void Mcp(string server, ClaudeMcpAction action);
}

/// <summary>A row that folds: its key, whether anything hangs under it, and whether it starts open (a marketplace does; a plugin, with its many parts, does not).</summary>
internal sealed record ClaudeFold(string Key, bool HasChildren, bool DefaultOpen);

/// <summary>A marketplace with the plugins installed from it; a null marketplace is the group of plugins whose marketplace is not listed.</summary>
internal sealed record ClaudePluginGroup(ClaudeCapability? Marketplace, IReadOnlyList<ClaudeCapability> Plugins)
{
    public string Key => "plugins/" + (Marketplace?.Name ?? "\0none");
    public string Label => Marketplace?.Name ?? "No marketplace";
    public ClaudeFold Fold => new(Key, Plugins.Count > 0, true);
}

/// <summary>One entry of a row's menu.</summary>
internal sealed record ClaudeCapabilityAction(string Name, string Label, Action Run, string? Tip = null);

/// <summary>What Claude can reach: MCP servers, plugins under their marketplaces, skills, subagents and hooks, each with its source and switches.</summary>
internal sealed class ClaudeCapabilitiesSurface(IClaudeCapabilityHost pane, IReadOnlyList<ClaudeCapability> capabilities)
{
    private static readonly (ClaudeCapabilityKind Kind, string Heading)[] Sections =
    [
        (ClaudeCapabilityKind.Mcp, "MCP servers"), (ClaudeCapabilityKind.Plugin, "Plugins"), (ClaudeCapabilityKind.Skill, "Skills"),
        (ClaudeCapabilityKind.Agent, "Subagents"), (ClaudeCapabilityKind.Hook, "Hooks")
    ];

    private sealed class Folding(Avalonia.Controls.Shapes.Path chevron, Control? stem, ClaudeFold fold)
    {
        public ClaudeFold Fold { get; } = fold;
        public Avalonia.Controls.Shapes.Path Chevron { get; } = chevron;
        public Control? Stem { get; } = stem;
        public Control? Parts { get; set; }
    }

    private readonly Dictionary<string, Folding> folding = [];

    /// <summary>
    /// Marketplaces in the order they are listed, each with the plugins named <c>plugin@marketplace</c> after it, then the
    /// plugins of no listed marketplace (removed, or inline) as one last group, so no plugin is lost.
    /// </summary>
    public static IReadOnlyList<ClaudePluginGroup> PluginGroups(IReadOnlyList<ClaudeCapability> capabilities)
    {
        var plugins = capabilities.Where(item => item.Kind == ClaudeCapabilityKind.Plugin).ToArray();
        var marketplaces = capabilities.Where(item => item.Kind == ClaudeCapabilityKind.Marketplace).ToArray();
        var groups = marketplaces.Select(market => new ClaudePluginGroup(market, [.. plugins.Where(plugin => plugin.Detail == market.Name)])).ToList();
        var loose = plugins.Where(plugin => marketplaces.All(market => market.Name != plugin.Detail)).ToArray();
        if (loose.Length > 0) groups.Add(new(null, loose));
        return groups;
    }

    private static readonly (string Kind, string Label)[] Addable = [("mcp", "MCP server"), ("skill", "Create a skill"), ("addSkill", "Add a skill"), ("hook", "Hook"), ("plugin", "Plugin"), ("marketplace", "Marketplace")];

    /// <summary>The edit a row's switch proposes, or null for a capability Claude Code gives no switch.</summary>
    private static PendingEdit? ToggleFor(ClaudeCapability item) => item.Kind switch
    {
        // A server no file declares (a claude.ai connector, a plugin's), or one switched off in Claude Code's own list, is switched by Claude Code itself.
        ClaudeCapabilityKind.Mcp when SwitchedByClaude(item) => null,
        ClaudeCapabilityKind.Mcp => new(new McpEdit(item.Name, !item.Enabled), item.Enabled ? $"Deny \"{item.Name}\"" : $"Allow \"{item.Name}\""),
        ClaudeCapabilityKind.Plugin => new(new PluginEdit(item.Name, !item.Enabled), item.Enabled ? $"Turn off \"{item.Name}\"" : $"Turn on \"{item.Name}\""),
        ClaudeCapabilityKind.Skill => new(new SkillEdit(item.Name, !item.Enabled), item.Enabled ? $"Turn off \"{item.Name}\"" : $"Turn on \"{item.Name}\""),
        _ => null
    };

    private static bool SwitchedByClaude(ClaudeCapability item) => item.Origin.Path is null || item.Enabled && item.Status == ClaudeMcpStatus.Disabled;

    /// <summary>
    /// The rows with what a health check said about the declared servers and what a sign-in or another action has said since, which wins.
    /// </summary>
    internal static IReadOnlyList<ClaudeCapability> WithStates(IEnumerable<ClaudeCapability> items, IReadOnlyList<ClaudeMcpState> declared, IReadOnlyList<ClaudeMcpState> live) =>
        [.. items.Select(item =>
        {
            // A server a settings file turned off is not one Claude Code dials.
            if (item.Kind != ClaudeCapabilityKind.Mcp || !item.Enabled && item.Origin.Path is not null) return item;
            if ((live.FirstOrDefault(state => state.Name == item.Name) ?? declared.FirstOrDefault(state => state.Name == item.Name)) is not { } state) return item;
            var next = item with { Status = state.Status, StatusText = null, Message = state.Message };
            if (item.Origin.Path is not null) return next;
            var on = state.Status != ClaudeMcpStatus.Disabled;
            return next with { Enabled = on, DisabledBy = on ? null : item.DisabledBy };
        })];

    // Uninstalling and marketplace runs are Claude's own CLI against a scope it accepts; managed settings have none.
    private static ClaudeWritableScope? WritableScope(ClaudeCapability item) =>
        ClaudeValues.WritableScopes.Cast<ClaudeWritableScope?>().FirstOrDefault(scope => scope!.Value.Name() == item.Origin.Scope.Name());

    public Control View
    {
        get
        {
            var list = new StackPanel();
            var adding = new DockPanel { Name = "ClaudeReachHeader", Margin = new Thickness(8, 4) };
            Button? addButton = null;
            addButton = Ui.IconButton("add", "Add to Claude", () =>
            {
                var menu = new ContextMenu { Name = "ClaudeAddMenu", Placement = PlacementMode.BottomEdgeAlignedRight, PlacementTarget = addButton };
                foreach (var (kind, label) in Addable)
                {
                    // Every add opens a dialog before it finishes, so each label ends in an ellipsis.
                    var entry = Ui.Menu(label + "…", () =>
                    {
                        if (kind == "marketplace") pane.Marketplace(new AddMarketplace("", ClaudeWritableScope.User));
                        else pane.Add(kind);
                    });
                    entry.Name = "ClaudeAdd_" + kind;
                    menu.Items.Add(entry);
                }
                addButton!.ContextMenu = menu;
                menu.Open(addButton);
            });
            addButton.Name = "ClaudeAdd";
            addButton.Width = addButton.Height = 24;
            addButton.Padding = new Thickness(4);
            addButton.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(addButton, Dock.Right);
            adding.Children.Add(addButton);
            // Docked after "+", so it sits to its left.
            if (pane.RefreshSlot() is { } refresh)
            {
                DockPanel.SetDock(refresh, Dock.Right);
                adding.Children.Add(refresh);
            }
            var reach = Ui.Text("WHAT CLAUDE CAN REACH", Ui.Muted, 11);
            reach.TextWrapping = TextWrapping.Wrap;
            reach.VerticalAlignment = VerticalAlignment.Center;
            adding.Children.Add(reach);
            list.Children.Add(new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = adding });
            list.Children.Add(pane.TereditorTools());
            if (capabilities.Count == 0)
            {
                var none = Ui.Text("No additional capabilities are configured here.", Ui.Muted, 13);
                none.Margin = new Thickness(8);
                list.Children.Add(none);
            }
            folding.Clear();
            foreach (var (kind, heading) in Sections)
            {
                var rows = capabilities.Where(item => item.Kind == kind).ToArray();
                var groups = kind == ClaudeCapabilityKind.Plugin ? PluginGroups(capabilities) : [];
                if (rows.Length == 0 && groups.Count == 0) continue;
                var section = new StackPanel { Name = "ClaudeCapabilitySection", Tag = kind };
                section.Children.Add(new Border { Background = Ui.Header, Padding = new Thickness(8, 2), Child = Ui.Text(heading.ToUpperInvariant(), Ui.Muted, 11) });
                if (kind == ClaudeCapabilityKind.Plugin) AddTree(section, groups);
                else foreach (var item in rows) section.Children.Add(Row(item));
                list.Children.Add(section);
            }
            return list;
        }
    }

    // A marketplace is the parent row; its plugins hang under it by the same connectors an @-import hangs under its file.
    private void AddTree(StackPanel section, IReadOnlyList<ClaudePluginGroup> groups)
    {
        foreach (var group in groups)
        {
            section.Children.Add(group.Marketplace is { } market ? Row(market, group.Fold) : NoMarketplaceRow(group));
            if (group.Plugins.Count == 0) continue;
            var parts = new StackPanel { Name = "ClaudeCapabilityChildren", Tag = group.Key, IsVisible = IsOpen(group.Fold) };
            for (var index = 0; index < group.Plugins.Count; index++)
            {
                var plugin = group.Plugins[index];
                var last = index == group.Plugins.Count - 1;
                var fold = plugin.Parts is { Count: > 0 } ? new ClaudeFold("plugin/" + plugin.Name, true, false) : null;
                parts.Children.Add(Child(Row(plugin, fold, underMarketplace: group.Marketplace is not null), 1, last));
                if (fold is null) continue;
                var inner = PluginPartsPanel(plugin, fold, last);
                folding[fold.Key].Parts = inner;
                parts.Children.Add(inner);
            }
            folding[group.Key].Parts = parts;
            section.Children.Add(parts);
        }
    }

    // What a folded row stands for: a plugin's panel is shut until the user opens it, a marketplace's is open until the user shuts it.
    private bool IsOpen(ClaudeFold fold) => fold.DefaultOpen ? !pane.IsCollapsed(fold.Key) : pane.IsCollapsed(fold.Key);

    private static readonly (ClaudePluginPartKind Kind, string Heading, string One, string Many)[] PartKinds =
    [
        (ClaudePluginPartKind.Skill, "Skills", "skill", "skills"), (ClaudePluginPartKind.Command, "Commands", "command", "commands"),
        (ClaudePluginPartKind.Agent, "Agents", "agent", "agents"), (ClaudePluginPartKind.Hook, "Hooks", "hook", "hooks"),
        (ClaudePluginPartKind.Mcp, "MCP servers", "MCP server", "MCP servers"), (ClaudePluginPartKind.Lsp, "LSP servers", "LSP server", "LSP servers"),
        (ClaudePluginPartKind.OutputStyle, "Output styles", "output style", "output styles"), (ClaudePluginPartKind.Workflow, "Workflows", "workflow", "workflows"),
        (ClaudePluginPartKind.Theme, "Themes", "theme", "themes"), (ClaudePluginPartKind.Monitor, "Monitors", "monitor", "monitors")
    ];

    /// <summary>The count line of a plugin row: "12 skills, 3 agents", or why nothing is listed.</summary>
    internal static string PartsSummary(ClaudeCapability plugin)
    {
        if (plugin.Parts is null) return "Files not found";
        if (plugin.Parts.Count == 0) return "Adds nothing";
        return string.Join(", ", PartKinds.Select(kind => (kind, count: plugin.Parts.Count(part => part.Kind == kind.Kind))).Where(item => item.count > 0)
            .Select(item => $"{item.count} {(item.count == 1 ? item.kind.One : item.kind.Many)}"));
    }

    // The parts of one plugin, grouped by kind: a heading row per kind under the plugin, the parts under the heading.
    private StackPanel PluginPartsPanel(ClaudeCapability plugin, ClaudeFold fold, bool pluginLast)
    {
        var panel = new StackPanel { Name = "ClaudeCapabilityChildren", Tag = fold.Key, IsVisible = IsOpen(fold), Opacity = plugin.Enabled ? 1 : 0.55 };
        var kinds = PartKinds.Select(kind => (kind, parts: plugin.Parts!.Where(part => part.Kind == kind.Kind).ToArray())).Where(item => item.parts.Length > 0).ToArray();
        for (var index = 0; index < kinds.Length; index++)
        {
            var (kind, parts) = kinds[index];
            var headingLast = index == kinds.Length - 1;
            var heading = Ui.Text($"{kind.Heading} · {parts.Length}", Ui.Muted, 11);
            heading.Name = "ClaudePluginKind";
            heading.Tag = kind.Kind;
            heading.Margin = new Thickness(8, 4);
            panel.Children.Add(Child(heading, 2, headingLast, [pluginLast]));
            for (var number = 0; number < parts.Length; number++)
                panel.Children.Add(Child(PartRow(parts[number]), 3, number == parts.Length - 1, [pluginLast, headingLast]));
        }
        return panel;
    }

    // One thing a plugin adds: its name as Claude Code shows it, what it is for, and the file that declares it.
    private Control PartRow(ClaudePluginPart part)
    {
        var row = new StackPanel { Name = "ClaudePluginPart", Tag = part, Margin = new Thickness(8, 3) };
        row.Children.Add(Ui.Text(part.Name, Ui.TextBrush, 13));
        if (part.Description is { Length: > 0 } description) row.Children.Add(ClaudeParts.Wrapped(description, Ui.Hint, 11));
        if (part.Path is { } path) row.Children.Add(ClaudeParts.SourceButton(path, null, pane.Open));
        Avalonia.Automation.AutomationProperties.SetName(row, part.Name);
        if (part.Description is not null) Avalonia.Automation.AutomationProperties.SetHelpText(row, part.Description);
        return row;
    }

    private static Control Child(Control content, int depth, bool last, IReadOnlyList<bool>? endedAbove = null)
    {
        var line = new DockPanel();
        foreach (var guide in ClaudeTree.Guides(depth, last, endedAbove)) line.Children.Add(guide);
        line.Children.Add(content);
        return line;
    }

    /// <summary>Folds or unfolds a parent's children, as a click on its row does.</summary>
    internal void Toggle(string key)
    {
        if (!folding.TryGetValue(key, out var slot) || slot.Parts is not { } parts) return;
        var open = !parts.IsVisible;
        pane.SetCollapsed(key, slot.Fold.DefaultOpen ? !open : open);
        parts.IsVisible = open;
        ClaudeTree.SetChevron(slot.Chevron, open);
        if (slot.Stem is not null) slot.Stem.IsVisible = open;
    }

    // The name, then a chevron when there is something to fold; the whole head row is the click target.
    private Control Disclosure(Control name, DockPanel head, ClaudeFold group)
    {
        var open = IsOpen(group);
        var chevron = ClaudeTree.Chevron(open);
        chevron.IsVisible = group.HasChildren;
        var named = new StackPanel { Orientation = Orientation.Horizontal, Children = { name, chevron } };
        if (!group.HasChildren) return named;
        head.Cursor = new Cursor(StandardCursorType.Hand);
        head.PointerPressed += (_, args) =>
        {
            if (!args.GetCurrentPoint(head).Properties.IsLeftButtonPressed) return;
            Toggle(group.Key);
            args.Handled = true;
        };
        return named;
    }

    // The parent's own glyph carries the stem; the line keeps the row's name and tag. No border: groups are apart by spacing.
    private Control Parent(StackPanel row, ClaudeFold group)
    {
        var glyph = ClaudeTree.Glyph(Ui.Icon("box", Ui.Hint, 14), group.HasChildren);
        var chevron = row.GetLogicalDescendants().OfType<Avalonia.Controls.Shapes.Path>().First(path => path.Name == "ClaudeCapabilityChevron");
        folding[group.Key] = new(chevron, glyph.Children.OfType<Border>().FirstOrDefault(border => border.Name == "ClaudeContextStem"), group);
        if (folding[group.Key].Stem is { } stem) stem.IsVisible = IsOpen(group);
        row.Margin = new Thickness(0);
        var line = new DockPanel { Margin = new Thickness(8, 4) };
        line.Children.Add(glyph);
        line.Children.Add(row);
        return line;
    }

    private Control NoMarketplaceRow(ClaudePluginGroup group)
    {
        var row = new StackPanel { Name = "ClaudeCapabilityGroup", Tag = group.Key, Margin = new Thickness(8, 4) };
        var head = new DockPanel { Background = Brushes.Transparent };
        head.Children.Add(Disclosure(Ui.Text(group.Label, Ui.TextBrush, 13), head, group.Fold));
        row.Children.Add(head);
        var hint = Ui.Text("Installed from a marketplace that is not listed, or from a local folder", Ui.Hint, 11);
        row.Children.Add(hint);
        return Parent(row, group.Fold);
    }

    /// <summary>What a row's menu offers, in order.</summary>
    internal IReadOnlyList<ClaudeCapabilityAction> Actions(ClaudeCapability item)
    {
        var actions = new List<ClaudeCapabilityAction>();
        // The sign-in and the reconnect come first; they act at once. A server a settings file turned off has nothing to reconnect.
        if (item.Kind == ClaudeCapabilityKind.Mcp && (item.Enabled || item.Origin.Path is null))
            foreach (var action in ClaudeMcpActions.For(item.Status))
            {
                if (action == ClaudeMcpAction.SignIn && !pane.CanSignIn(item.Name)) continue;
                if (action is ClaudeMcpAction.TurnOn or ClaudeMcpAction.TurnOff && !SwitchedByClaude(item)) continue;
                actions.Add(new("ClaudeMcp" + action, ClaudeMcpActions.Label(action), () => pane.Mcp(item.Name, action)));
            }
        if (ToggleFor(item) is { } toggle) actions.Add(new("ClaudeCapabilityToggle", item.Enabled ? "Turn off…" : "Turn on…", () => pane.Review(toggle)));
        var writable = WritableScope(item);
        // Only a server a file of the user's or the project's declares can go; a plugin's, a connector's or a managed one has no entry here.
        if (item.Kind == ClaudeCapabilityKind.Mcp && item.Origin.Path is not null && writable is { } home)
            actions.Add(new("ClaudeMcpRemove", "Remove…", () => pane.Review(new(new McpRemoveEdit(item.Name), $"Remove \"{item.Name}\" from {home.Name()} scope") { Scope = home })));
        if (item.Kind == ClaudeCapabilityKind.Marketplace && writable is { } ownScope)
        {
            actions.Add(new("ClaudeMarketplaceUpdate", "Update from source…", () => pane.Marketplace(new UpdateMarketplace(item.Name))));
            actions.Add(new("ClaudeMarketplaceRemove", "Remove…", () => pane.Marketplace(new RemoveMarketplace(item.Name, ownScope))));
        }
        if (item.Kind == ClaudeCapabilityKind.Plugin && writable is { } from)
        {
            foreach (var to in ClaudeValues.WritableScopes.Where(scope => scope != from))
                actions.Add(new("ClaudeCapabilityMove_" + to.Name(), $"Move to {to.Name()}…", () => pane.Move(new(item.Name, from, to)), ClaudeValues.PluginScopeWording(to)));
            actions.Add(new("ClaudeCapabilityUninstall", "Uninstall…", () => pane.Uninstall(new(item.Name, from))));
        }
        // A skill is a folder in the user's or the project's skills directory; plugin and managed skills are not listed here.
        if (item.Kind == ClaudeCapabilityKind.Skill && item.Origin.Path is { } folder)
        {
            actions.Add(new("ClaudeSkillOpen", "Open SKILL.md", () => pane.Open(System.IO.Path.Combine(folder, "SKILL.md"), null)));
            foreach (var file in pane.SkillFolderFiles(folder).Take(MaxFileActions))
                actions.Add(new("ClaudeSkillOpenFile", "Open " + file, () => pane.Open(System.IO.Path.Combine(folder, file), null)));
            if (item.Origin.Scope == ClaudeConfigScope.User && pane.ProjectRoot is { Length: > 0 })
                actions.Add(new("ClaudeSkillMove_project", "Move to project…", () => pane.MoveSkill(new(item.Name, ClaudeWritableScope.User, ClaudeWritableScope.Project)),
                    "Keep it in the project's .claude/skills folder. Only this project uses it."));
            else if (item.Origin.Scope == ClaudeConfigScope.Project)
                actions.Add(new("ClaudeSkillMove_user", "Move to user…", () => pane.MoveSkill(new(item.Name, ClaudeWritableScope.Project, ClaudeWritableScope.User)),
                    "Keep it in ~/.claude/skills. All your projects use it."));
        }
        // A skill folder or a subagent file of the user or the project: shown in the file manager, or deleted after asking.
        if (item.Kind is ClaudeCapabilityKind.Skill or ClaudeCapabilityKind.Agent && item.Origin.Path is { } entry &&
            item.Origin.Scope is ClaudeConfigScope.User or ClaudeConfigScope.Project)
        {
            if (pane.RevealLabel is { } reveal) actions.Add(new("ClaudeEntryReveal", reveal, () => pane.Reveal(entry)));
            var (kind, noun) = item.Kind == ClaudeCapabilityKind.Skill ? (ClaudeEntryKind.Skill, "skill") : (ClaudeEntryKind.Agent, "subagent");
            actions.Add(new("ClaudeEntryDelete", $"Delete {noun}…", () => pane.Delete(kind, entry, item.Name)));
        }
        return actions;
    }

    // A skill folder with many files lists the first few; the file manager shows the rest.
    private const int MaxFileActions = 10;

    /// <summary>The file a row's source link opens: a skill's SKILL.md, since the skill itself is a folder, else the capability's own file.</summary>
    internal static string? SourceFile(ClaudeCapability item) =>
        item.Kind == ClaudeCapabilityKind.Skill && item.Origin.Path is { } folder ? System.IO.Path.Combine(folder, "SKILL.md") : item.Origin.Path;

    private Control Row(ClaudeCapability item, ClaudeFold? group = null, bool underMarketplace = false)
    {
        var row = new StackPanel { Name = "ClaudeCapability", Tag = item, Margin = new Thickness(8, 4) };
        var head = new DockPanel { Background = Brushes.Transparent };
        var actions = Actions(item);
        // The status and the scope chip sit on the line under the name, so the name keeps the row's full width.
        var tags = new WrapPanel { Name = "ClaudeCapabilityTags", Orientation = Orientation.Horizontal };
        if (actions.Count > 0)
        {
            Button? menuButton = null;
            menuButton = Ui.IconButton("more", $"Actions for {item.Name}", () =>
            {
                var menu = new ContextMenu { Name = "ClaudeCapabilityActions", Placement = PlacementMode.BottomEdgeAlignedRight, PlacementTarget = menuButton };
                foreach (var action in actions)
                {
                    var entry = Ui.Menu(action.Label, action.Run);
                    entry.Name = action.Name;
                    if (action.Tip is not null) ToolTip.SetTip(entry, action.Tip);
                    menu.Items.Add(entry);
                }
                menuButton!.ContextMenu = menu;
                menu.Open(menuButton);
            });
            menuButton.Name = "ClaudeCapabilityMenu";
            menuButton.Width = menuButton.Height = 22;
            menuButton.Padding = new Thickness(4);
            DockPanel.SetDock(menuButton, Dock.Right);
            head.Children.Add(menuButton);
        }
        if (!item.Enabled)
        {
            var off = Ui.Text(item.DisabledBy is { } by ? $"OFF · {by.Scope.Name().ToUpperInvariant()}" : "OFF", Ui.Hint, 10);
            off.Name = "ClaudeCapabilityOff";
            off.Margin = new Thickness(4, 0);
            if (item.DisabledBy?.Path is not null) ToolTip.SetTip(off, $"Switched off in {item.DisabledBy.Scope.Name()} settings");
            DockPanel.SetDock(off, Dock.Right);
            head.Children.Add(off);
        }
        if (item.Origin.Path is null)
        {
            var chip = ClaudeParts.ScopeChip(item.Origin.Scope.Name(), ClaudeParts.ScopeMeaning(item.Origin.Scope.Name()));
            chip.VerticalAlignment = VerticalAlignment.Center;
            tags.Children.Add(chip);
        }
        if (item.Status is { } status)
        {
            var badge = StatusBadge(status, item.StatusText);
            badge.VerticalAlignment = VerticalAlignment.Center;
            badge.Margin = new Thickness(0, 0, 6, 0);
            tags.Children.Insert(0, badge);
        }
        Control name = Ui.Text(item.Name, Ui.TextBrush, 13);
        if (group is not null) name = Disclosure(name, head, group);
        head.Children.Add(name);
        row.Children.Add(head);
        if (tags.Children.Count > 0) row.Children.Add(tags);
        var problem = item.Message ?? (item.Status == ClaudeMcpStatus.NeedsAuth && !pane.CanSignIn(item.Name) ? ClaudeMcpFlow.ElsewhereNote : null);
        if (problem is { Length: > 0 })
        {
            var said = ClaudeParts.Wrapped(problem, item.Status == ClaudeMcpStatus.Failed ? Ui.Danger : Ui.Hint, 11);
            said.Name = "ClaudeMcpMessage";
            row.Children.Add(said);
        }
        if (item.DisabledBy?.Path is { } disabledPath && disabledPath != item.Origin.Path)
            row.Children.Add(ClaudeParts.SourceButton(disabledPath, item.DisabledBy.KeyPath, pane.Open));
        if (SourceFile(item) is { } path)
        {
            var source = new WrapPanel { Orientation = Orientation.Horizontal };
            var open = ClaudeParts.SourceButton(path, item.Origin.KeyPath, pane.Open);
            open.Margin = new Thickness(0, 0, 4, 0);
            source.Children.Add(open);
            source.Children.Add(ClaudeParts.ScopeChip(item.Origin.Scope.Name(), ClaudeParts.ScopeMeaning(item.Origin.Scope.Name())));
            row.Children.Add(source);
        }
        // Under its marketplace a plugin's marketplace name is the parent row; elsewhere it stays on the row.
        if (item.Detail is { } detail && !underMarketplace)
        {
            var line = ClaudeParts.Code(detail, Ui.Hint);
            if (item.Status is not null) ToolTip.SetTip(line, detail);
            row.Children.Add(line);
        }
        if (item.Kind == ClaudeCapabilityKind.Plugin)
        {
            var summary = Ui.Text(PartsSummary(item), Ui.Hint, 11);
            summary.Name = item.Parts is null ? "ClaudePluginMissing" : "ClaudePluginSummary";
            row.Children.Add(summary);
        }
        if (group is not null) return Parent(row, group);
        if (item.Kind == ClaudeCapabilityKind.Plugin) return row;
        return new Border { BorderBrush = Ui.BorderBrush, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
    }

    /// <summary>The health of a server as a short coloured word; an unknown status shows Claude's own text, muted.</summary>
    internal static TextBlock StatusBadge(ClaudeMcpStatus status, string? raw)
    {
        var brush = status switch
        {
            ClaudeMcpStatus.Connected => (IBrush)Ui.Success,
            ClaudeMcpStatus.NeedsAuth or ClaudeMcpStatus.Pending or ClaudeMcpStatus.Waiting => Ui.Warning,
            ClaudeMcpStatus.Failed => Ui.Danger,
            _ => Ui.Muted
        };
        var badge = Ui.Text(ClaudeMcpActions.Word(status, raw), brush, 10);
        badge.Name = "ClaudeMcpStatus";
        badge.Tag = status;
        return badge;
    }
}