using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;
using Tereditor.UI.Plugins;

namespace Tereditor.UI.Panels;

/// <summary>One remote a forge serves: the plugin that owns it (H24 routing), its name for the forge, and the remote.</summary>
internal sealed record ForgeChoice(string PluginId, string Forge, RepoHostForgeRemote Remote)
{
    public string Key => PluginId + "|" + Remote.Name;
}

/// <summary>
/// The Forge side pane: one pane for every forge. It asks each active repo hosting provider with a Forge part (W28) which of the
/// workspace's remotes it serves (the host's recognition decides), off the UI thread, and shows the chosen one's content. Several remotes
/// get a row of choices, origin first; none gets a plain line. A workspace change cancels the question and drops a late answer.
/// </summary>
internal sealed class ForgePane : DockPanel
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    private readonly PluginRegistry registry;
    private readonly Func<string> workspace;
    private readonly Func<string, Func<Control>, Control> mount;
    private readonly WrapPanel choices = new() { Name = "ForgeChoices", Margin = new Thickness(8, 6, 8, 0), IsVisible = false };
    private readonly ContentControl body = new() { Name = "ForgeBody", HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    // The choice the user made per workspace, kept for the session only.
    private readonly Dictionary<string, string> chosen = [];
    // One content control per plugin, retargeted across workspaces and remotes while the plugin allows it.
    private readonly Dictionary<string, (Control Content, Control Host, string Workspace, string Remote)> contents = [];
    private IReadOnlyList<ForgeChoice> found = [];
    private string? failure;
    private string askedKey = "";
    private string foundFor = "";
    private int generation;
    private CancellationTokenSource? asking;

    public ForgePane(PluginRegistry registry, Func<string> workspace, Func<string, Func<Control>, Control> mount)
    {
        this.registry = registry; this.workspace = workspace; this.mount = mount;
        Name = "ForgePane";
        Background = Ui.Sidebar;
        SetDock(choices, Dock.Top); Children.Add(choices);
        Children.Add(body);
        DetachedFromVisualTree += (_, _) => { asking?.Cancel(); askedKey = ""; };
        AttachedToVisualTree += (_, _) => Sync();
        Sync();
    }

    /// <summary>The forges whose plugins are on and contribute a Forge part, by plugin id.</summary>
    internal IReadOnlyList<PluginRow<RepoHostUIRegistration>> Providers() =>
        [.. registry.RepoHostUis.Where(row => registry.Active.Contains(row.PluginId) && row.Value.Forge is not null).OrderBy(row => row.PluginId, StringComparer.Ordinal)];

    /// <summary>The remotes found for the current workspace, origin first.</summary>
    internal IReadOnlyList<ForgeChoice> Found => found;

    /// <summary>Asks the providers again when the workspace or the set of providers changed; cheap otherwise. Called on plugin and workspace changes.</summary>
    internal void Sync(bool force = false)
    {
        var current = workspace();
        var providers = Providers();
        var key = current + "\n" + string.Join(',', providers.Select(row => row.PluginId));
        if (!force && key == askedKey) return;
        askedKey = key;
        asking?.Cancel();
        var mine = ++generation;
        if (foundFor != current) { found = []; choices.IsVisible = false; Message("Looking for this project's forge…"); }
        if (current.Length == 0 || providers.Count == 0) { found = []; failure = null; foundFor = current; Show(current); return; }
        if (!this.IsAttachedToVisualTree()) { askedKey = ""; return; }
        var cancel = asking = new CancellationTokenSource(Deadline);
        _ = AskAsync(current, providers, mine, cancel.Token);
    }

    private async Task AskAsync(string current, IReadOnlyList<PluginRow<RepoHostUIRegistration>> providers, int mine, CancellationToken token)
    {
        // Each provider asks its host half; none of it runs on the UI thread, and one that fails or is slow costs only its own remotes.
        var answers = await Task.WhenAll(providers.Select(row => Task.Run(async () =>
        {
            var name = registry.Entry(row.PluginId)?.Label ?? registry.Manifests.GetValueOrDefault(row.PluginId)?.Label ?? row.PluginId;
            try
            {
                var remotes = await row.Value.Forge!.Remotes(current, token);
                return (Choices: remotes.Select(remote => new ForgeChoice(row.PluginId, name, remote)).ToArray(), Error: (string?)null);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (!token.IsCancellationRequested) Console.Error.WriteLine($"Forge pane: {row.PluginId} could not list remotes: {error.Message}");
                return ([], name + ": " + (error is OperationCanceledException ? "it did not answer in time." : error.Message));
            }
        }, CancellationToken.None)));
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // A late answer for another workspace, or one a newer question replaced, is dropped.
            if (mine != generation || current != workspace()) return;
            failure = answers.Select(answer => answer.Error).FirstOrDefault(error => error is not null);
            found = [.. answers.SelectMany(answer => answer.Choices).OrderBy(choice => choice.Remote.Name == "origin" ? 0 : 1).ThenBy(choice => choice.Remote.Name, StringComparer.Ordinal).ThenBy(choice => choice.PluginId, StringComparer.Ordinal)];
            foundFor = current;
            Show(current);
        });
    }

    private void Show(string current)
    {
        choices.Children.Clear();
        choices.IsVisible = false;
        if (current.Length == 0) { Message("Open a project to see its forge."); return; }
        if (Providers().Count == 0) { Message("No forge plugin is on. Turn one on in Settings, Plugins."); return; }
        if (foundFor != current) return;
        if (found.Count == 0 && failure is not null)
        {
            // A failed question is not an empty answer: say what failed and offer to ask again.
            var retry = Ui.Button("Retry", () => Sync(force: true));
            retry.Name = "ForgeRetry";
            retry.HorizontalAlignment = HorizontalAlignment.Left;
            retry.Margin = new Thickness(12, 0);
            var line = Line("Couldn't ask the forge plugins about this project. " + failure);
            body.Content = new StackPanel { Children = { line, retry } };
            return;
        }
        if (found.Count == 0)
        {
            Message("No forge serves this project. None of its git remotes is on a host that a forge plugin knows.");
            return;
        }
        var pick = found.FirstOrDefault(choice => choice.Key == chosen.GetValueOrDefault(current)) ?? found[0];
        if (found.Count > 1)
        {
            choices.IsVisible = true;
            foreach (var choice in found)
            {
                var chip = Ui.Segment("ForgeChoice_" + choice.PluginId + "_" + choice.Remote.Name, choice.Remote.Name + " · " + choice.Forge);
                chip.IsChecked = choice == pick;
                ToolTip.SetTip(chip, choice.Forge + ": " + choice.Remote.Repo);
                Avalonia.Automation.AutomationProperties.SetName(chip, "Show " + choice.Forge + " for the remote " + choice.Remote.Name);
                chip.Click += (_, _) => { chosen[current] = choice.Key; Show(current); };
                choices.Children.Add(chip);
            }
        }
        Content(pick, current);
    }

    private void Content(ForgeChoice pick, string current)
    {
        if (Providers().FirstOrDefault(row => row.PluginId == pick.PluginId) is not { Value.Forge: { } forge }) return;
        if (contents.TryGetValue(pick.PluginId, out var held) && (held.Workspace != current || held.Remote != pick.Remote.Name))
        {
            var kept = forge.Retarget is { } retarget && Safe(() => retarget(held.Content, current, pick.Remote.Name));
            if (kept) contents[pick.PluginId] = held = held with { Workspace = current, Remote = pick.Remote.Name };
            else contents.Remove(pick.PluginId);
        }
        if (!contents.TryGetValue(pick.PluginId, out held))
        {
            Control? made = null;
            var host = mount(pick.PluginId, () => made = forge.Create(current, pick.Remote.Name));
            contents[pick.PluginId] = held = (made ?? host, host, current, pick.Remote.Name);
        }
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
        line.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        line.TextTrimming = Avalonia.Media.TextTrimming.None;
        line.Margin = new Thickness(12);
        return line;
    }

    private static bool Safe(Func<bool> call)
    {
        try { return call(); }
        catch (Exception error) { Console.Error.WriteLine("Forge pane callback failed: " + error.Message); return false; }
    }
}