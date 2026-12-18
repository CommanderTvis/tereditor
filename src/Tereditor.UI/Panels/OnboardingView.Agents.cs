using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api;
using Tereditor.UI.Plugins;

namespace Tereditor.UI.Panels;

/// <summary>Step 2: the default agent, grouped by whether it has a chat, with what this computer has installed.</summary>
internal sealed partial class OnboardingView
{
    /// <summary>
    /// The agent plugins the guide knows: which have a chat and a terminal (as the plugins really offer them today) and the command a
    /// PATH probe looks for. ACP agents come from a registry, so there is no single command to find.
    /// </summary>
    internal sealed record AgentKind(string PluginId, string Command, bool Chat, bool Terminal);

    internal static readonly IReadOnlyList<AgentKind> AgentKinds =
    [
        new("claude-code", "claude", Chat: true, Terminal: true),
        new("pi", "pi", Chat: true, Terminal: true),
        new("acp", "", Chat: true, Terminal: false),
        new("codex", "codex", Chat: false, Terminal: true),
        new("omp", "omp", Chat: false, Terminal: true)
    ];

    /// <summary>
    /// The status of an agent that is not on PATH but whose plugin says tereditor can download a pinned copy (<see cref="PluginRosterEntry.ManagedDownload"/>).
    /// It only informs: the guide has no download button, and nothing downloads from here.
    /// </summary>
    internal const string NotOnPathButDownloadable = "Not on PATH, but we can download it for you";

    internal const string FoundText = "Found on this computer";

    /// <summary>The status line of an agent card: whether its command was found, and for an agent that is not, whether tereditor can download it.</summary>
    internal static string StatusOf(AgentKind kind, PluginRosterEntry entry, bool? installed, bool remote) =>
        kind.Command.Length == 0 ? "Agents from the ACP registry"
        : installed is { } known ? known ? FoundText : entry.ManagedDownload ? NotOnPathButDownloadable : "Not found on PATH"
        : remote ? "Not checked on this host" : "Checking…";

    // What was found: true on this computer, false not on PATH, absent not known.
    private readonly Dictionary<string, bool> found = new(StringComparer.Ordinal);
    private bool detectionDone;

    /// <summary>
    /// Looks for each agent off the UI thread. An enabled plugin's launcher already knows (its host probed it, with the user's own
    /// command); otherwise, on a local host, a PATH scan that only checks files exist. Nothing runs, downloads or installs.
    /// </summary>
    private async Task DetectAgentsAsync()
    {
        foreach (var row in registry.Launchers)
        {
            bool? installed;
            try { installed = row.Value.Availability().Installed; }
            catch (Exception) { installed = null; }
            if (installed is { } known && AgentKinds.Any(kind => kind.PluginId == row.PluginId)) found[row.PluginId] = known;
        }
        if (!remote)
        {
            var wanted = AgentKinds.Where(kind => kind.Command.Length > 0 && !found.ContainsKey(kind.PluginId)).ToArray();
            try
            {
                // The app's own host may still be reading the login shell's PATH; an agent found there must not read as missing.
                await Tereditor.Plugins.Api.Host.ExecutableSearch.WhenResolvedAsync(lifetime.Token);
                var probed = await Task.Run(() => wanted.Select(kind => (kind.PluginId, AgentExecutable.Probe(kind.Command).Installed)).ToArray(), lifetime.Token);
                foreach (var (plugin, installed) in probed) if (installed is { } known) found[plugin] = known;
            }
            catch (OperationCanceledException) { return; }
        }
        detectionDone = true;
        if (!closed && step == 1) RenderAgents();
    }

    /// <summary>The roster entries of the agents this host can run, in the guide's order.</summary>
    private IEnumerable<(AgentKind Kind, PluginRosterEntry Entry)> Agents() => AgentKinds
        .Select(kind => (kind, entry: state.Current.Plugins.FirstOrDefault(entry => entry.Id == kind.PluginId)))
        .Where(pair => pair.entry is { Status: not (PluginStatus.Refused or PluginStatus.Failed) })
        .Select(pair => (pair.kind, pair.entry!));

    private void RenderAgents()
    {
        this.FindControl<ContentControl>("OpenInIcon")!.Content = Ui.Icon(mode == Chat ? "chat" : "terminal", Ui.TextBrush, 14);
        this.FindControl<TextBlock>("OpenInLabel")!.Text = mode == Chat ? "Chat" : "Terminal";
        var groups = this.FindControl<StackPanel>("AgentGroups")!;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        var refocus = focused is not null && groups.IsVisualAncestorOf(focused) ? focused.Name : null;
        groups.Children.Clear();
        var agents = Agents().ToList();
        if (agents.Count == 0)
        {
            groups.Children.Add(new TextBlock { Text = "This host offers no agent plugins.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        }
        else if (mode == Chat)
        {
            Group(groups, "Chat agents", null, agents.Where(pair => pair.Kind.Chat));
            Group(groups, "Terminal agents", "No chat, so these open in a terminal.", agents.Where(pair => !pair.Kind.Chat));
        }
        else
        {
            Group(groups, "Terminal agents", null, agents.Where(pair => pair.Kind.Terminal));
            Group(groups, "Chat-only agents", "No terminal, so these open in a chat.", agents.Where(pair => !pair.Kind.Terminal));
        }
        this.FindControl<TextBlock>("AgentDetectionNote")!.Text = remote
            ? "This window is connected to another computer, so installed agents are not checked here."
            : detectionDone ? "Found means the agent's command is on this computer's PATH. Nothing is downloaded or installed."
            : "Looking for installed agents…";
        this.FindControl<TextBlock>("AgentLater")!.Text =
            "Your default agent comes first in the Agent pane, is selected when you create a workspace, and writes blueprints when it can. Change it any time from the setup guide in Settings › About.";
        if (refocus is not null && groups.GetVisualDescendants().OfType<Control>().FirstOrDefault(control => control.Name == refocus) is { } again)
            Dispatcher.UIThread.Post(() => again.Focus(Avalonia.Input.NavigationMethod.Tab), DispatcherPriority.Input);
    }

    private void Group(StackPanel groups, string title, string? note, IEnumerable<(AgentKind Kind, PluginRosterEntry Entry)> members)
    {
        var list = members.ToList();
        if (list.Count == 0) return;
        var group = new StackPanel { Spacing = 8, Name = "AgentGroup_" + title.Replace(' ', '_') };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold });
        heading.Children.Add(new TextBlock { Text = list.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), Classes = { "hint" } });
        group.Children.Add(heading);
        if (note is not null) group.Children.Add(new TextBlock { Text = note, FontSize = 12, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap });
        var grid = new UniformGrid { Columns = narrow ? 1 : 2 };
        foreach (var (kind, entry) in list) grid.Children.Add(AgentCard(kind, entry));
        group.Children.Add(grid);
        groups.Children.Add(group);
    }

    private Button AgentCard(AgentKind kind, PluginRosterEntry entry)
    {
        var picked = agent == kind.PluginId;
        var off = entry.Status == PluginStatus.Disabled;
        var blocked = off ? PluginRegistry.Unavailable(entry.Id, state.Current.Plugins) : null;
        var status = StatusOf(kind, entry, found.TryGetValue(kind.PluginId, out var installed) ? installed : null, remote);
        var color = status == FoundText ? Ui.Success : Ui.Hint;
        var detail = blocked is { } need ? $"Needs {state.Current.Plugins.FirstOrDefault(other => other.Id == need.Id)?.Label ?? need.Id}, which {need.Why}."
            : off ? "Picking it turns on its plugin when you continue." : null;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(12) };
        var badge = new Border { Width = 32, Height = 32, CornerRadius = new(8), Background = Ui.ChipFill, Child = PluginIcons.ResolveSettings(entry), VerticalAlignment = VerticalAlignment.Center };
        if (badge.Child is Control icon) { icon.HorizontalAlignment = HorizontalAlignment.Center; icon.VerticalAlignment = VerticalAlignment.Center; }
        Ui.Place(row, badge);
        var text = new StackPanel { Spacing = 2, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new TextBlock { Text = entry.Label, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (entry.Support == PluginSupportLevels.Early) title.Children.Add(EarlyBadge());
        text.Children.Add(title);
        text.Children.Add(new TextBlock { Text = status, FontSize = 12, Foreground = color, TextWrapping = TextWrapping.Wrap });
        if (detail is not null) text.Children.Add(new TextBlock { Text = detail, FontSize = 12, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap });
        Ui.Place(row, text, 0, 1);
        Ui.Place(row, Mark(picked), 0, 2);
        var card = new Button { Name = "AgentCard_" + kind.PluginId, Content = row, Margin = new Thickness(0, 0, narrow ? 0 : 12, 12), IsEnabled = blocked is null };
        card.Classes.Add("choice");
        card.Classes.Set("selected", picked);
        AutomationProperties.SetName(card, $"{entry.Label}. {status}.{(detail is null ? "" : " " + detail)}{(picked ? " Selected." : "")}");
        card.Click += (_, _) => { agent = kind.PluginId; agentPicked = true; RenderAgents(); };
        return card;
    }

    internal static Border EarlyBadge()
    {
        var badge = new Border { Classes = { "badge" }, Child = new TextBlock { Text = "Early support", FontSize = 11 } };
        ToolTip.SetTip(badge, "Basic support: the core flows work; deeper integration is still to come.");
        return badge;
    }

    /// <summary>
    /// Saves the picked agent as the default. Its plugin is turned on only when the user clicked its card in this guide, through the same
    /// path as Settings › Plugins (which asks before turning on dependencies); a default shown from before is never enabled by Continue.
    /// </summary>
    private async Task<bool> SaveAgentAsync()
    {
        if (agent is null) return true;
        if (agentPicked && state.Current.Plugins.FirstOrDefault(entry => entry.Id == agent) is { Status: PluginStatus.Disabled } entry &&
            await PluginSwitches.EnableAsync(state, window, [entry]) is { } problem)
        {
            ShowError(problem);
            return false;
        }
        if (!state.Supports(HostProtocol.Onboarding) || state.Current.Settings.DefaultAgent == agent) return true;
        return await Share(HostStateChange.Setting("default-agent", agent));
    }
}