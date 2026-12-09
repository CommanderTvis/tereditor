using Avalonia.Controls;

using Tereditor.Plugins.Api;
using Tereditor.Plugins.Api.UI;
using Tereditor.Plugins.UI.Kit;

namespace Tereditor.Plugins.Forge.UI;

/// <summary>
/// One forge's part of the Forge pane: only buttons, each opening a tab of the forge's document scheme for the chosen remote. The shared tabs
/// come first (Issues, the forge's change requests, its runs), only where the forge declares them, then the forge's own tabs, then Settings.
/// </summary>
internal sealed class ForgePaneContent : StackPanel
{
    private readonly IPluginUIContext context;
    private string workspace;
    private ForgeSite site;

    public ForgePaneContent(IPluginUIContext context, ForgeSite site, string workspace)
    {
        this.context = context;
        this.site = site;
        this.workspace = workspace;
        Name = "ForgePaneContent";
        Spacing = 6;
        Margin = new Avalonia.Thickness(10);
        var forge = site.Forge;
        if (forge.Capabilities.Issues) Children.Add(Open("Issues", ForgeIcons.AlertImportant, ForgeListTab.Issues));
        if (forge.Capabilities.Changes) Children.Add(Open(forge.Words.Changes, ForgeIcons.GitPullRequest, ForgeListTab.Pulls));
        if (forge.Capabilities.Runs) Children.Add(Open(forge.Words.Runs, ForgeIcons.PlayCircle, ForgeMethods.Runs));
        foreach (var tab in forge.Tabs.Where(tab => tab.InPane)) Children.Add(Open(tab.Label, tab.Icon, tab.Id));
        Children.Add(Open("Settings", ForgeIcons.Settings, ForgeListTab.Settings));
    }

    /// <summary>Points the buttons at another workspace or remote of the same forge.</summary>
    public bool Retarget(string workspaceId, ForgeSite next)
    {
        if (next.Forge != site.Forge) return false;
        workspace = workspaceId; site = next;
        return true;
    }

    private Button Open(string label, string icon, string id)
    {
        var button = Ui.Button(label, () => _ = OpenAsync(label, id), icon);
        button.Name = "Forge" + id;
        button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        return button;
    }

    private async Task OpenAsync(string title, string id)
    {
        try { await context.OpenDocumentAsync(workspace, site.Forge.Scheme, site.DocumentId(id), ForgeUI.Title(site, title)); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            context.Notify(PluginNotificationKind.Error, "Couldn't open " + site.Forge.Words.Forge, error.Message);
        }
    }
}