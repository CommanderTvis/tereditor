using Tereditor.Host.Abstractions;
using Tereditor.Plugins.Api.UI;

namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    // A host that predates remembered choices (protocol 34) keeps none, so there a choice lasts for the session.
    private readonly Dictionary<string, string> sessionForgeChoices = [];
    // The forge parts this window listens to, by identity; one a plugin took back is let go.
    private readonly HashSet<RepoHostForge> watchedForges = new(ReferenceEqualityComparer.Instance);

    /// <summary>The Forge pane's control when it has been shown in this window.</summary>
    internal Panels.ForgePane? ForgePaneControl => toolContent.GetValueOrDefault("forge") as Panels.ForgePane;

    private Panels.ForgePane ForgePanel()
    {
        WatchForges();
        return new(Plugins, () => atHome ? "" : workspaceRoot, Mount, new(ForgeChoice, SaveForgeChoice, () => branchStatus is { HasOrigin: true } status ? status.RemoteName : ""));
    }

    private string ForgeChoice() => state.Current.ForgeChoices.GetValueOrDefault(projectRoot) ?? sessionForgeChoices.GetValueOrDefault(projectRoot, "");

    private void SaveForgeChoice(string choice)
    {
        if (projectRoot.Length == 0) return;
        if (state.Supports(HostProtocol.ForgeChoices)) { _ = ShareAsync(HostStateChange.ForgeChoice(projectRoot, choice)); return; }
        sessionForgeChoices[projectRoot] = choice;
        ForgePaneControl?.Refresh();
    }

    // Plugin and workspace changes ask the forges again; the pane compares what it asked last itself.
    private void SyncForgePane()
    {
        WatchForges();
        if (ForgePaneControl is not { } pane) return;
        pane.Prune();
        pane.Sync();
    }

    private void WatchForges()
    {
        var live = Plugins.RepoHostUis.Where(row => Plugins.Active.Contains(row.PluginId) && row.Value.Forge is not null).Select(row => row.Value.Forge!).ToArray();
        foreach (var gone in watchedForges.Where(forge => !live.Any(kept => ReferenceEquals(kept, forge))).ToArray()) { gone.Changed -= ForgeSignInsChanged; watchedForges.Remove(gone); }
        foreach (var forge in live) if (watchedForges.Add(forge)) forge.Changed += ForgeSignInsChanged;
    }

    // A forge that now knows the branch's remote changes the header and the Review section too, not only the pane.
    private void ForgeSignInsChanged()
    {
        ForgePaneControl?.Nudge();
        RequestBranchStatus(false, force: true);
    }
}