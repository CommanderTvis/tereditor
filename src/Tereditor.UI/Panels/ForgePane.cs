using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

namespace Tereditor.UI.Panels;

/// <summary>One repository a forge serves: the plugin that owns it (H24 routing), the forge's name, the remote its tabs use, and every remote that leads to it.</summary>
internal sealed record ForgeChoice(string PluginId, string Forge, RepoHostForgeRemote Remote, IReadOnlyList<string> Names)
{
    public string Key => PluginId + "|" + Remote.Id;

    /// <summary>The submodule's path as the screen shows it; empty for a repository of the project itself.</summary>
    public string Submodule { get; } = Remote.Submodule.Length == 0 ? "" : new RepoHostRemoteId(Remote.Submodule, Remote.Name).ShownSubmodule;

    /// <summary>Whether a remembered key means this repository, under any of its remotes' names.</summary>
    public bool Answers(string key) => Names.Any(name => key == PluginId + "|" + RepoHostRemoteId.Format(Remote.Submodule, name));
}

/// <summary>
/// What the pane reads from the window, all in memory: the choice the host remembers for the project (<c>plugin id|remote</c>, see <see cref="RepoHostForgeRemote.Id"/>; empty for
/// none), how to change it, and the remote the current branch belongs to (empty while unknown).
/// </summary>
internal sealed record ForgePaneState(Func<string> Saved, Action<string> Save, Func<string> Branch);

/// <summary>
/// The Forge side pane: one pane for every forge. It asks each active repo hosting provider with a Forge part (W28) which of the
/// workspace's remotes it serves (the host's recognition decides), off the UI thread, and shows the chosen one's content under a line that
/// names the forge and the repository. Several repositories get a row of choices, and those of submodules a part of their own under it. A forge that cannot answer gets a line with the reason and
/// Retry beside the ones that did, and so does a server nobody is signed in to, with Sign in; one that is late never holds the others up. A workspace change cancels the question and drops a late answer.
/// </summary>
internal sealed partial class ForgePane : DockPanel
{
    /// <summary>How long one forge may take to answer; checks shorten it.</summary>
    internal static TimeSpan Deadline { get; set; } = TimeSpan.FromSeconds(15);

    // How long the forges that answered wait for the rest, so the pane normally appears once and complete.
    private static readonly TimeSpan Together = TimeSpan.FromMilliseconds(400);

    /// <summary>The least time between two questions asked because something in the repository changed; checks shorten it.</summary>
    internal static TimeSpan Quiet { get; set; } = TimeSpan.FromSeconds(3);

    private sealed record Answer(IReadOnlyList<RepoHostForgeRemote> Remotes, string? Problem, IReadOnlyList<string> Servers);

    private const string Unserved = "No forge serves this project. None of its git remotes is on a host that a forge plugin knows.";

    private readonly PluginRegistry registry;
    private readonly Func<string> workspace;
    private readonly Func<string, Func<Control>, Control> mount;
    private readonly ForgePaneState state;
    private readonly WrapPanel choices = new() { Name = "ForgeChoices", Margin = new Thickness(8, 4, 8, 0), IsVisible = false };
    private readonly StackPanel notes = new() { Name = "ForgeNotes", Spacing = 2, IsVisible = false };
    private readonly TextBlock repository;
    private readonly ContentControl body = new() { Name = "ForgeBody", HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    // One content control per plugin, retargeted across workspaces and remotes while the plugin allows it.
    private readonly Dictionary<string, (Control Content, Control Host, string Workspace, RepoHostForgeRemote Remote)> contents = [];
    // The last answer of each forge for the workspace in answersFor, and the forges still being asked.
    private readonly Dictionary<string, Answer> answers = [];
    private readonly HashSet<string> waiting = [];
    private string answersFor = "";
    private IReadOnlyList<ForgeChoice> found = [];
    private string askedKey = "", foundFor = "", shown = "";
    private int generation;
    private bool reveal, again, nudged;
    private int nudges;
    private long askedAt;
    private CancellationTokenSource? asking;

    public ForgePane(PluginRegistry registry, Func<string> workspace, Func<string, Func<Control>, Control> mount, ForgePaneState state)
    {
        this.registry = registry; this.workspace = workspace; this.mount = mount; this.state = state;
        Name = "ForgePane";
        Background = Ui.Sidebar;
        repository = Ui.Text("", Ui.Muted, 12);
        repository.Name = "ForgeRepository"; repository.Margin = new Thickness(12, 4, 12, 0); repository.IsVisible = false;
        foreach (var part in new Control[] { choices, submodules, repository, notes }) { SetDock(part, Dock.Top); Children.Add(part); }
        Children.Add(body);
        DetachedFromVisualTree += (_, _) => { asking?.Cancel(); generation++; waiting.Clear(); nudges++; nudged = false; again = false; askedKey = ""; };
        AttachedToVisualTree += (_, _) => Sync();
        Sync();
    }

    /// <summary>The forges whose plugins are on and contribute a Forge part, by plugin id.</summary>
    internal IReadOnlyList<PluginRow<RepoHostUIRegistration>> Providers() =>
        [.. registry.RepoHostUis.Where(row => registry.Active.Contains(row.PluginId) && row.Value.Forge is not null).OrderBy(row => row.PluginId, StringComparer.Ordinal)];

    /// <summary>The repositories found for the current workspace: the project's own with origin's first, then the submodules' by path.</summary>
    internal IReadOnlyList<ForgeChoice> Found => found;

    /// <summary>The repository the pane shows; null when none was found.</summary>
    internal ForgeChoice? Shown => foundFor == workspace() ? Pick() : null;

    private string Label(string plugin) => registry.Entry(plugin)?.Label ?? registry.Manifests.GetValueOrDefault(plugin)?.Label ?? plugin;

    /// <summary>Asks the providers again when the workspace or the set of providers changed; cheap otherwise. Called on plugin and workspace changes.</summary>
    internal void Sync(bool force = false)
    {
        var current = workspace();
        var providers = Providers();
        var key = current + "\n" + string.Join(',', providers.Select(row => row.PluginId));
        if (!force && key == askedKey) { Refresh(); return; }
        askedKey = key;
        if (answersFor != current) { answers.Clear(); answersFor = current; }
        foreach (var gone in answers.Keys.Where(id => providers.All(row => row.PluginId != id)).ToArray()) answers.Remove(gone);
        if (foundFor != current) { found = []; Clear(); Message("Looking for this project's forge…"); }
        if (current.Length == 0 || providers.Count == 0) { asking?.Cancel(); generation++; waiting.Clear(); found = []; foundFor = current; Show(); return; }
        if (!this.IsAttachedToVisualTree()) { askedKey = ""; return; }
        // A forge that failed is asked again in front of the user; the others keep what they said.
        foreach (var failed in answers.Where(entry => entry.Value.Problem is not null).Select(entry => entry.Key).ToArray()) answers[failed] = answers[failed] with { Problem = null };
        Ask(current, providers, foundFor == current);
        if (foundFor == current) Show();
    }

    /// <summary>
    /// Something the answer depends on may have changed (the repository's configuration, a forge's sign-ins, the window came to the front): asks again
    /// behind what is shown, at most once per <see cref="Quiet"/>. Only a different answer changes the pane.
    /// </summary>
    internal void Nudge()
    {
        if (!this.IsAttachedToVisualTree()) { askedKey = ""; return; }
        if (waiting.Count > 0) { again = true; return; }
        if (nudged) return;
        nudged = true;
        _ = NudgeAsync(nudges);
    }

    // A burst of changes (a rebase writes many files) becomes one question.
    private async Task NudgeAsync(int mine)
    {
        var burst = TimeSpan.FromMilliseconds(100);
        var due = Quiet - TimeSpan.FromMilliseconds(Environment.TickCount64 - askedAt);
        await Task.Delay(due > burst ? due : burst).ConfigureAwait(false);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (mine != nudges) return;
            nudged = false;
            var (current, providers) = (workspace(), Providers());
            if (current.Length == 0 || providers.Count == 0 || waiting.Count > 0 || answersFor != current) { Sync(); return; }
            Ask(current, providers, false);
        });
    }

    /// <summary>The remembered choice or the branch's remote changed: shows the repository that follows from it.</summary>
    internal void Refresh()
    {
        if (foundFor == workspace()) Show();
    }

    private void Ask(string current, IReadOnlyList<PluginRow<RepoHostUIRegistration>> providers, bool revealed)
    {
        asking?.Cancel();
        var mine = ++generation;
        reveal = revealed; again = false; askedAt = Environment.TickCount64;
        waiting.Clear();
        waiting.UnionWith(providers.Select(row => row.PluginId));
        var cancel = asking = new CancellationTokenSource(Deadline);
        foreach (var row in providers) _ = AskOneAsync(row, current, mine, cancel.Token);
        if (!revealed && foundFor != current) _ = RevealAsync(current, mine);
    }

    private async Task AskOneAsync(PluginRow<RepoHostUIRegistration> row, string current, int mine, CancellationToken token)
    {
        // Each provider asks its host half; none of it runs on the UI thread, and one that fails or is slow costs only its own remotes.
        var answer = await Task.Run(async () =>
        {
            try
            {
                var remotes = await row.Value.Forge!.Remotes(current, token).AsTask().WaitAsync(token);
                return new Answer(remotes, null, await ServersAsync(row, current, token));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!token.IsCancellationRequested) Console.Error.WriteLine($"Forge pane: {row.PluginId} could not list remotes: {error.Message}");
                return new Answer([], error is OperationCanceledException ? "" : error.Message, []);
            }
        }, CancellationToken.None);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // A late answer for another workspace, or one a newer question replaced, is dropped.
            if (mine != generation || current != workspace()) return;
            // A forge that fails now keeps what it said before: the remotes are most likely still there.
            answers[row.PluginId] = answer.Problem is not null && answers.GetValueOrDefault(row.PluginId) is { } before ? before with { Problem = answer.Problem } : answer;
            waiting.Remove(row.PluginId);
            if (waiting.Count == 0 || reveal) Settle(current);
            if (waiting.Count == 0 && again) { again = false; Nudge(); }
        });
    }

    private async Task RevealAsync(string current, int mine)
    {
        await Task.Delay(Together);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (mine != generation || current != workspace() || waiting.Count == 0) return;
            reveal = true;
            if (answers.Values.Any(answer => answer.Remotes.Count > 0)) Settle(current);
        });
    }

    private void Settle(string current)
    {
        // The first answers may name nothing while another forge still thinks: that is not "no forge" yet.
        // A submodule's repository alone waits too, unless it is the remembered one: the project's own may still come and goes first.
        var saved = state.Saved();
        if (waiting.Count > 0 && answers.All(entry => entry.Value.Remotes.All(remote => remote.Submodule.Length > 0 && saved != entry.Key + "|" + remote.Id))) return;
        found = [.. answers.SelectMany(entry => entry.Value.Remotes.Select(remote => (Plugin: entry.Key, Remote: remote)))
            .OrderBy(entry => entry.Remote.Submodule, StringComparer.Ordinal).ThenBy(entry => entry.Remote.Name == "origin" ? 0 : 1).ThenBy(entry => entry.Remote.Name, StringComparer.Ordinal).ThenBy(entry => entry.Remote.PushOnly).ThenBy(entry => entry.Plugin, StringComparer.Ordinal)
            // Remotes that lead to one repository of one forge are one choice; a submodule is always apart, since its folder is another one.
            .GroupBy(entry => (entry.Plugin, entry.Remote.Submodule, Host: entry.Remote.Host.ToLowerInvariant(), Repo: entry.Remote.Repo.ToLowerInvariant()))
            .Select(group => new ForgeChoice(group.Key.Plugin, group.First().Remote.Forge is { Length: > 0 } name ? name : Label(group.Key.Plugin), group.First().Remote, [.. group.Select(entry => entry.Remote.Name).Distinct()]))];
        foundFor = current;
        Show();
    }

    /// <summary>The remembered repository while it exists, else the one the current branch's remote leads to, else the first (the project's origin, then by name, then the submodules').</summary>
    private ForgeChoice? Pick()
    {
        var (saved, branch) = (state.Saved(), state.Branch());
        return found.FirstOrDefault(choice => saved.Length > 0 && choice.Answers(saved)) ?? found.FirstOrDefault(choice => branch.Length > 0 && choice.Submodule.Length == 0 && choice.Names.Contains(branch)) ?? found.FirstOrDefault();
    }

    private void Clear()
    {
        choices.Children.Clear(); submodules.Children.Clear(); notes.Children.Clear();
        choices.IsVisible = submodules.IsVisible = notes.IsVisible = repository.IsVisible = false;
        shown = "";
    }

    private void Show()
    {
        var current = foundFor;
        var pick = current.Length > 0 ? Pick() : null;
        var troubles = answers.Where(entry => entry.Value.Problem is not null).OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => (Plugin: entry.Key, Text: Trouble(entry.Key, entry.Value.Problem!))).ToArray();
        var signedOut = SignedOut();
        // Only a first or an asked-for question says who is still thinking; one behind the pane stays silent.
        var late = reveal ? waiting.Order(StringComparer.Ordinal).ToArray() : [];
        // An answer equal to the last one leaves every control alone.
        var next = string.Join('\n', [current, pick?.Key ?? "", string.Join(',', Providers().Select(row => row.PluginId)), .. found.Select(choice => choice.Key + " " + choice.Remote + " " + string.Join(',', choice.Names)), .. troubles.Select(trouble => trouble.Text), .. signedOut.Select(server => server.Plugin + " " + server.Address), .. late]);
        if (next == shown) return;
        Clear();
        shown = next;
        if (current.Length == 0) { Message("Open a project to see its forge."); return; }
        if (Providers().Count == 0) { Message("No forge plugin is on. Turn one on in Settings, Plugins."); return; }
        if (pick is null)
        {
            if (late.Length > 0) { Message("Looking for this project's forge…"); return; }
            if (troubles.Length == 0 && signedOut.Length == 0) { Message(Unserved); return; }
            var panel = new StackPanel { Children = { Line(troubles.Length == 0 ? Unserved : "Couldn't ask the forge plugins about this project. " + string.Join(" ", troubles.Select(trouble => trouble.Text))) } };
            body.Content = panel;
            foreach (var server in signedOut) panel.Children.Add(SignInNote(server));
            if (troubles.Length == 0) return;
            // A failed question is not an empty answer: say what failed and offer to ask again.
            var retry = Retry();
            var actions = new WrapPanel { Margin = new Thickness(12, 0), ItemSpacing = 8, LineSpacing = 8, Children = { retry } };
            foreach (var (plugin, _) in troubles) if (Help(plugin) is { } help) actions.Children.Add(help);
            panel.Children.Insert(1, actions);
            return;
        }
        var own = found.Where(choice => choice.Submodule.Length == 0).ToArray();
        if (found.Count > 1)
        {
            choices.IsVisible = own.Length > 0;
            // The forge's name is enough until two choices share it.
            foreach (var choice in own) choices.Children.Add(Chip(choice, own.Count(other => other.Forge == choice.Forge) > 1 ? choice.Forge + " · " + choice.Remote.Name : choice.Forge, pick));
        }
        ShowSubmodules(pick);
        repository.IsVisible = true;
        // The path comes last: when the pane is narrow the marked choice above still shows it, and the repository stays readable.
        repository.Text = pick.Forge + " · " + pick.Remote.Repo + (pick.Submodule.Length > 0 ? " · " + pick.Submodule : "");
        ToolTip.SetTip(repository, Describe(pick));
        AutomationProperties.SetName(repository, pick.Forge + " repository " + pick.Remote.Repo + (pick.Submodule.Length > 0 ? " of the submodule " + pick.Submodule : ""));
        foreach (var (plugin, text) in troubles) notes.Children.Add(Note("ForgeProblem_" + plugin, text, Help(plugin), Retry()));
        foreach (var server in signedOut) notes.Children.Add(SignInNote(server));
        foreach (var plugin in late) notes.Children.Add(Note("ForgeWaiting_" + plugin, "Still asking " + Label(plugin) + "…"));
        notes.IsVisible = notes.Children.Count > 0;
        Content(pick, current);
    }

    private ToggleButton Chip(ForgeChoice choice, string label, ForgeChoice pick)
    {
        var chip = Ui.Segment("ForgeChoice_" + choice.PluginId + "_" + choice.Remote.Id, label);
        // The end of a path tells submodules apart, the start of a forge's name does.
        chip.Content = new TextBlock { Text = label, MaxWidth = 220, TextTrimming = choice.Submodule.Length > 0 ? TextTrimming.LeadingCharacterEllipsis : TextTrimming.CharacterEllipsis };
        chip.IsChecked = choice == pick;
        ToolTip.SetTip(chip, Describe(choice));
        AutomationProperties.SetName(chip, "Show " + choice.Forge + " " + choice.Remote.Repo + " for the remote " + choice.Remote.Name + (choice.Submodule.Length > 0 ? " of the submodule " + choice.Submodule : ""));
        chip.Click += (_, _) =>
        {
            // The host answers with the new state, which moves the mark; until then it stays where it is.
            chip.IsChecked = choice == Pick();
            state.Save(choice.Key);
        };
        return chip;
    }

    private string Trouble(string plugin, string problem) => problem.Length == 0 ? Label(plugin) + " did not answer in time." : Label(plugin) + ": " + problem;

    // Where a choice leads, for its tooltip: the repository, its server and the git remotes behind it.
    private static string Describe(ForgeChoice choice)
    {
        var host = Uri.TryCreate(choice.Remote.Host, UriKind.Absolute, out var address) && address.Host.Length > 0 ? address.Authority : choice.Remote.Host;
        var names = string.Join(", ", choice.Names);
        return (choice.Submodule.Length > 0 ? "Submodule " + choice.Submodule + "\n" : "") + choice.Forge + ": " + choice.Remote.Repo + (host.Length > 0 ? " on " + host : "") + "\n" + (choice.Names.Count > 1 ? "Git remotes: " : "Git remote: ") + names
            + (choice.Remote.PushOnly ? " (pushes here, fetches from elsewhere)" : "");
    }

    private Button Retry()
    {
        var retry = Ui.Button("Retry", () => Sync(force: true));
        retry.Name = "ForgeRetry";
        retry.VerticalAlignment = VerticalAlignment.Top;
        return retry;
    }

    // One small line beside the working forge; the full reason is its tooltip.
    private static Grid Note(string name, string text, params Control?[] actions)
    {
        var line = Ui.Text(text, Ui.Muted, 12);
        line.Name = name;
        line.TextWrapping = TextWrapping.Wrap; line.MaxLines = 3;
        ToolTip.SetTip(line, text);
        var note = new Grid { ColumnDefinitions = new("*,Auto"), Margin = new Thickness(12, 4, 8, 0), Children = { line } };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        foreach (var action in actions)
        {
            if (action is null) continue;
            if (action is Button button) button.Padding = new Thickness(8, 0);
            row.Children.Add(action);
        }
        if (row.Children.Count == 0) return note;
        Grid.SetColumn(row, 1);
        note.Children.Add(row);
        return note;
    }

    private void Content(ForgeChoice pick, string current)
    {
        if (Providers().FirstOrDefault(row => row.PluginId == pick.PluginId) is not { Value.Forge: { } forge }) return;
        if (contents.TryGetValue(pick.PluginId, out var held) && (held.Workspace != current || held.Remote != pick.Remote))
        {
            var kept = forge.Retarget is { } retarget && Safe(() => retarget(held.Content, current, pick.Remote.Id));
            if (kept) contents[pick.PluginId] = held = held with { Workspace = current, Remote = pick.Remote };
            else contents.Remove(pick.PluginId);
        }
        if (!contents.TryGetValue(pick.PluginId, out held))
        {
            Control? made = null;
            var host = mount(pick.PluginId, () => made = forge.Create(current, pick.Remote.Id));
            contents[pick.PluginId] = held = (made ?? host, host, current, pick.Remote);
        }
        if (ReferenceEquals(body.Content, held.Host)) return;
        (held.Host.Parent as ContentControl)?.SetValue(ContentControl.ContentProperty, null);
        body.Content = held.Host;
    }

    /// <summary>Drops the content of plugins that left, so a plugin switched off leaves nothing behind.</summary>
    internal void Prune()
    {
        var live = Providers().Select(row => row.PluginId).ToHashSet();
        foreach (var gone in contents.Keys.Where(id => !live.Contains(id)).ToArray()) contents.Remove(gone);
    }

    private void Message(string text) => body.Content = Line(text);

    private static TextBlock Line(string text)
    {
        var line = Ui.Text(text, Ui.Muted, 13);
        line.Name = "ForgeMessage";
        line.TextWrapping = TextWrapping.Wrap;
        line.TextTrimming = TextTrimming.None;
        line.Margin = new Thickness(12);
        return line;
    }

    private static bool Safe(Func<bool> call)
    {
        try { return call(); }
        catch (Exception error) { Console.Error.WriteLine("Forge pane callback failed: " + error.Message); return false; }
    }
}