using Avalonia.Controls;
using Avalonia.Media;

using Tereditor.Plugins.Api.UI;

namespace Tereditor.Plugins.Gitea.UI;

/// <summary>
/// Settings › Gitea and Forgejo (W4): the logins of the tea command-line tool with Add server…, Sign in again and Sign out…
/// (<see cref="ForgeAccounts"/>), then the cache switch. tea keeps the logins and tokens.
/// </summary>
internal sealed class GiteaSettingsPage : StackPanel
{
    public GiteaSettingsPage(IPluginUIContext context)
    {
        Spacing = 8;
        var description = new TextBlock { Text = "tereditor works with Gitea and Forgejo through the tea command-line tool. tea keeps the logins and tokens, and tereditor stores none. The Forge pane shows a remote when you are signed in to its server.", TextWrapping = TextWrapping.Wrap };
        description.Classes.Add("settings-description");
        var row = new Border { Child = new ForgeAccounts(context, GiteaUI.Definition) };
        row.Classes.Add("settings-row");
        Children.Add(description);
        Children.Add(row);
        Children.Add(ForgeUI.CacheSettings(context, GiteaUI.Definition));
    }
}
