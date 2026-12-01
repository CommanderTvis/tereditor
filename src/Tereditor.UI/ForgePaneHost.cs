namespace Tereditor.UI;

public sealed partial class WorkbenchWindow
{
    /// <summary>The Forge pane's control when it has been shown in this window.</summary>
    internal Panels.ForgePane? ForgePaneControl => toolContent.GetValueOrDefault("forge") as Panels.ForgePane;

    private Panels.ForgePane ForgePanel() => new(Plugins, () => WorkspaceMounted && !atHome ? workspaceRoot : "", Mount);

    // Plugin and workspace changes ask the forges again; the pane compares what it asked last itself.
    private void SyncForgePane()
    {
        if (ForgePaneControl is not { } pane) return;
        pane.Prune();
        pane.Sync();
    }
}